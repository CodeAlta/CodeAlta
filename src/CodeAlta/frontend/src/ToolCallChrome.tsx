import { useEffect, useMemo, useState, type CSSProperties } from "react";
import { Button, Tag } from "@blueprintjs/core";
import { ActivitySpinner } from "./ActivitySpinner";
import { AppIcon } from "./AppIcon";
import { highlightCode } from "./codeHighlight";
import { useShellLanguage } from "./shellLanguage";
import { highlightLines, type ToolState } from "./toolCall";

/** The shell language a command of this system is written in, for its colors. */
export const shellLanguage = typeof navigator !== "undefined" && navigator.platform.startsWith("Win") ? "powershell" : "bash";

/** How far a call is, as a tag: its tile and its details say it the same way. */
export function ToolStateTag({ state }: { state: ToolState }) {
  const { t } = useShellLanguage();
  return <Tag minimal round className="tool-state" data-state={state}
    intent={state === "running" ? "primary" : state === "completed" ? "success" : state === "failed" ? "danger" : "none"}
    icon={state === "running" ? <ActivitySpinner size={11} /> : undefined}>
    {t(state === "running" ? "Running" : state === "completed" ? "Completed" : state === "failed" ? "Failed" : state === "canceled" ? "Canceled" : "Pending")}
  </Tag>;
}

/** Copies a text; the icon confirms it for a moment. It is disabled while there is no text to copy yet. */
export function CopyButton({ text, label }: { text: string | null; label: string }) {
  const { t } = useShellLanguage();
  const [copied, setCopied] = useState(false);
  useEffect(() => {
    if (!copied) return;
    const timer = setTimeout(() => setCopied(false), 1600);
    return () => clearTimeout(timer);
  }, [copied]);
  return <Button variant="minimal" size="small" className="tool-copy" icon={<AppIcon name={copied ? "check" : "copy"} size={14} />}
    aria-label={label} title={copied ? t("Copied") : label} disabled={text === null}
    onClick={() => text !== null && void navigator.clipboard?.writeText(text).then(() => setCopied(true), () => { /* Nothing is copied. */ })} />;
}

/** The command a call runs, as it is typed at a prompt. */
export function CommandBlock({ command, language = shellLanguage }: { command: string; language?: string }) {
  const { t } = useShellLanguage();
  const html = useMemo(() => highlightCode(command, language), [command, language]);
  return <div className="tool-command">
    <span className="tool-command-prompt" aria-hidden="true">❯</span>
    <pre className="tool-command-text" tabIndex={0} aria-label={t("Command")}>{html !== null ? <code dangerouslySetInnerHTML={{ __html: html }} /> : <code>{command}</code>}</pre>
    <CopyButton text={command} label={t("Copy command")} />
  </div>;
}

/** A text in the colors of its language, when it has one the page knows. */
export function CodeBlock({ text, language }: { text: string; language?: string | null }) {
  const html = useMemo(() => language ? highlightCode(text, language) : null, [text, language]);
  return <pre className="tool-code" tabIndex={0}>{html !== null ? <code dangerouslySetInnerHTML={{ __html: html }} /> : <code>{text}</code>}</pre>;
}

/** Lines of a file with their numbers, in the colors of the language of the file. */
export function CodeLines({ lines, start, language }: { lines: readonly string[]; start: number; language: string }) {
  const html = useMemo(() => highlightLines(lines, language), [lines, language]);
  return <div className="tool-code-lines" role="group" tabIndex={0} style={{ "--tool-line-digits": String(start + lines.length - 1).length } as CSSProperties}>
    {lines.map((line, index) => <div key={index} className="tool-code-line"><span className="tool-code-number">{start + index}</span>
      {html ? <span className="tool-code-text" dangerouslySetInnerHTML={{ __html: html[index] || " " }} /> : <span className="tool-code-text">{line || " "}</span>}
    </div>)}
  </div>;
}
