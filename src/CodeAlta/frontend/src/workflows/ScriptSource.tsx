import { useMemo, useState } from "react";
import { useShellLanguage } from "../shellLanguage";
import { CodeLines, CopyButton } from "../ToolCallChrome";
import { formatJavaScript, isCompactJavaScript } from "./formatJavaScript";

type ScriptSourceMode = "formatted" | "original";

/**
 * The source of a script of Code Mode, in the colors of JavaScript and with line numbers. Compact or single-line
 * scripts are pretty-printed by default with a toggle back to the original lines (which match runtime error line
 * numbers); already-readable multiline scripts keep their original lines by default.
 */
export function ScriptSource({ source, className, showCopy = false }: { source: string; className?: string; showCopy?: boolean }) {
  const { t } = useShellLanguage();
  const normalized = useMemo(() => source.replace(/\r\n?/gu, "\n").replace(/\n$/u, ""), [source]);
  const formatted = useMemo(() => formatJavaScript(source), [source]);
  const canFormat = formatted !== normalized;
  const defaultFormatted = useMemo(() => canFormat && isCompactJavaScript(source, formatted), [canFormat, source, formatted]);
  const [override, setOverride] = useState<{ source: string; mode: ScriptSourceMode } | null>(null);
  const mode: ScriptSourceMode = !canFormat ? "original"
    : override?.source === source ? override.mode
    : defaultFormatted ? "formatted" : "original";
  const displayed = mode === "formatted" ? formatted : normalized;
  const lines = useMemo(() => displayed.split("\n"), [displayed]);

  return <div className={className ? `workflow-script-source ${className}` : "workflow-script-source"} data-format={mode}>
    {(canFormat || showCopy) && <div className="script-source-toolbar">
      {canFormat ? <div className="script-view-toggle" role="group" aria-label={t("Script")}>
        <button type="button" aria-pressed={mode === "formatted"}
          title={t("Formatted for readability; switch to Original for exact error line numbers")}
          onClick={() => setOverride({ source, mode: "formatted" })}>{t("Formatted")}</button>
        <button type="button" aria-pressed={mode === "original"}
          onClick={() => setOverride({ source, mode: "original" })}>{t("Original")}</button>
      </div> : <span />}
      <CopyButton text={displayed} label={t("Copy")} />
    </div>}
    <CodeLines lines={lines} start={1} language="javascript" />
  </div>;
}
