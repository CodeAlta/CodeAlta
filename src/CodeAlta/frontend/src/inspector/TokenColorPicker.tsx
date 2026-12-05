import { useMemo, useState } from "react";
import { Button, InputGroup, PopoverNext, Tab, Tabs, Tag } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { formatLocale } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import { computeApcaLc, computeWcagRatio, parseCssColor, rgbaToHex, type InspectorTokenOption } from "./types";

/**
 * Token-aware Blueprint color picker (`Tokens | Custom`) showing:
 * - Swatch preview + hex/token readout
 * - 4-state binding (`Theme default`, `Token alias`, `Custom literal`, `None`)
 * - Live normative WCAG 2.2 AA badge (`4.5:1` / `3.0:1`) and advisory APCA `Lc` score against `contrastAgainstColor`.
 */
export function TokenColorPicker({
  value,
  resolvedColor,
  isAlias,
  aliasTarget,
  tokens = [],
  contrastAgainstColor,
  contrastRole = "normal-text",
  allowInherit = false,
  allowNone = false,
  disabled = false,
  onBegin,
  onPreview,
  onCommit,
  onCancel,
}: Readonly<{
  value: string;
  resolvedColor?: string | null;
  isAlias?: boolean;
  aliasTarget?: string | null;
  tokens?: readonly InspectorTokenOption[];
  contrastAgainstColor?: string | null;
  contrastRole?: string | null;
  allowInherit?: boolean;
  allowNone?: boolean;
  disabled?: boolean;
  onBegin?: () => void;
  onPreview?: (cssColor: string) => void;
  onCommit: (nextValue: string) => void;
  onCancel?: () => void;
}>) {
  const { locale } = useShellLanguage();
  const [open, setOpen] = useState(false);
  const [tab, setTab] = useState<"tokens" | "custom">(isAlias || tokens.length > 0 ? "tokens" : "custom");
  const [query, setQuery] = useState("");
  const [draft, setDraft] = useState(resolvedColor || value);

  const displayColor = resolvedColor || value;
  const parsed = useMemo(() => parseCssColor(draft) ?? parseCssColor(displayColor), [draft, displayColor]);
  const hexValue = parsed ? rgbaToHex(parsed) : "#000000";

  const requiredRatio = contrastRole === "normal-text" ? 4.5 : 3.0;
  const liveRatio = useMemo(
    () => (contrastAgainstColor ? computeWcagRatio(open ? draft : displayColor, contrastAgainstColor) : null),
    [contrastAgainstColor, open, draft, displayColor],
  );
  const liveApca = useMemo(
    () => (contrastAgainstColor ? computeApcaLc(open ? draft : displayColor, contrastAgainstColor) : null),
    [contrastAgainstColor, open, draft, displayColor],
  );
  const hasLiveRatio = typeof liveRatio === "number" && Number.isFinite(liveRatio);
  const hasLiveApca = typeof liveApca === "number" && Number.isFinite(liveApca);
  const wcagPass = hasLiveRatio && liveRatio >= requiredRatio;
  const regional = useMemo(() => formatLocale(locale), [locale]);
  const ratioText = hasLiveRatio ? liveRatio.toLocaleString(regional, { minimumFractionDigits: 2, maximumFractionDigits: 2 }) : "";
  const requiredText = hasLiveRatio ? requiredRatio.toLocaleString(regional, { minimumFractionDigits: 1, maximumFractionDigits: 1 }) : "";
  const apcaText = hasLiveApca ? liveApca.toLocaleString(regional, { maximumFractionDigits: 0, signDisplay: liveApca > 0 ? "always" : "auto" }) : "";

  const filteredTokens = useMemo(() => {
    const q = query.trim().toLowerCase();
    const colorTokens = tokens.filter(t => t.type === "color");
    if (!q) return colorTokens;
    return colorTokens.filter(t => t.path.toLowerCase().includes(q) || t.value.toLowerCase().includes(q));
  }, [tokens, query]);

  const handleOpenChange = (nextOpen: boolean) => {
    if (disabled) return;
    if (nextOpen && !open) {
      setDraft(displayColor);
      onBegin?.();
    } else if (!nextOpen && open) {
      onCancel?.();
    }
    setOpen(nextOpen);
  };

  const commitValue = (next: string) => {
    setOpen(false);
    onCommit(next);
  };

  return (
    <PopoverNext
      isOpen={open}
      onInteraction={handleOpenChange}
      placement="left-start"
      content={
        <div className="ca-color-popover" onKeyDown={e => { if (e.key === "Escape") { e.stopPropagation(); setOpen(false); onCancel?.(); } }}>
          <Tabs selectedTabId={tab} onChange={id => setTab(id as "tokens" | "custom")} renderActiveTabPanelOnly>
            <Tab
              id="tokens"
              title={`Tokens${tokens.length > 0 ? ` (${tokens.filter(t => t.type === "color").length})` : ""}`}
              panel={
                <div className="ca-color-tokens-pane">
                  <InputGroup
                    size="small"
                    leftIcon="search"
                    placeholder="Filter color tokens…"
                    value={query}
                    onValueChange={setQuery}
                  />
                  <div className="ca-color-token-list">
                    {allowInherit && (
                      <button type="button" className="ca-color-token-row" onClick={() => commitValue("inherit")}>
                        <span className="ca-swatch-chip ca-swatch-inherit" />
                        <span className="ca-color-token-name">Theme default</span>
                      </button>
                    )}
                    {allowNone && (
                      <button type="button" className="ca-color-token-row" onClick={() => commitValue("transparent")}>
                        <span className="ca-swatch-chip ca-swatch-none" />
                        <span className="ca-color-token-name">None (transparent)</span>
                      </button>
                    )}
                    {filteredTokens.map(tok => (
                      <button
                        key={tok.path}
                        type="button"
                        className={`ca-color-token-row${aliasTarget === tok.path ? " is-selected" : ""}`}
                        onMouseEnter={() => { setDraft(tok.value); onPreview?.(tok.value); }}
                        onClick={() => commitValue(`{${tok.path}}`)}
                      >
                        <span className="ca-swatch-chip" style={{ background: tok.value }} />
                        <span className="ca-color-token-name">{tok.path}</span>
                        <code className="ca-color-token-val">{tok.value}</code>
                      </button>
                    ))}
                    {filteredTokens.length === 0 && (
                      <div className="ca-color-empty">No matching color tokens</div>
                    )}
                  </div>
                </div>
              }
            />
            <Tab
              id="custom"
              title="Custom"
              panel={
                <div className="ca-color-custom-pane">
                  <div className="ca-color-custom-row">
                    <input
                      type="color"
                      className="ca-color-native-well"
                      aria-label="Pick color"
                      value={hexValue}
                      onInput={e => {
                        const next = (e.currentTarget as HTMLInputElement).value;
                        setDraft(next);
                        onPreview?.(next);
                      }}
                      onChange={e => {
                        const next = e.currentTarget.value;
                        setDraft(next);
                        onPreview?.(next);
                      }}
                    />
                    <InputGroup
                      size="small"
                      fill
                      value={draft}
                      placeholder="#2563EB or oklch(...)"
                      onValueChange={next => {
                        setDraft(next);
                        onPreview?.(next);
                      }}
                      onKeyDown={e => {
                        if (e.key === "Enter") {
                          e.preventDefault();
                          commitValue(draft.trim());
                        }
                      }}
                    />
                  </div>
                  <div className="ca-color-custom-actions">
                    <Button size="small" minimal onClick={() => { setOpen(false); onCancel?.(); }}>Cancel</Button>
                    <Button size="small" intent="primary" onClick={() => commitValue(draft.trim())}>Apply</Button>
                  </div>
                </div>
              }
            />
          </Tabs>

          {contrastAgainstColor && (
            <div className="ca-color-contrast-footer">
              <div className="ca-color-contrast-sample" style={{ background: contrastAgainstColor, color: open ? draft : displayColor }}>
                Aa
              </div>
              <div className="ca-color-contrast-metrics">
                {hasLiveRatio ? (
                  <>
                    <Tag minimal intent={wcagPass ? "success" : "danger"} className="ca-contrast-tag">
                      WCAG {ratioText}:1 {wcagPass ? "AA" : `(< ${requiredText})`}
                    </Tag>
                    {hasLiveApca && (
                      <span className="ca-apca-advisory" title="Advisory APCA W3 0.0.98G-4g perceptual lightness contrast">
                        APCA Lc {apcaText} (advisory)
                      </span>
                    )}
                  </>
                ) : (
                  <Tag minimal intent="warning" className="ca-contrast-tag">Manual review</Tag>
                )}
              </div>
            </div>
          )}
        </div>
      }
    >
      <button
        type="button"
        className="ca-color-trigger"
        disabled={disabled}
        aria-label={`Color ${isAlias && aliasTarget ? aliasTarget : displayColor}`}
      >
        <span className="ca-swatch-chip" style={{ background: displayColor }} />
        <span className="ca-color-trigger-label">
          {isAlias && aliasTarget ? (
            <span className="ca-token-pill"><AppIcon name="tag" size={11} /> {aliasTarget}</span>
          ) : (
            <code>{displayColor}</code>
          )}
        </span>
        {hasLiveRatio && (
          <span
            className={`ca-contrast-pill ${wcagPass ? "is-pass" : "is-fail"}`}
            title={`WCAG 2.2 AA contrast ${ratioText}:1 (requires ${requiredText}:1)${hasLiveApca ? ` · APCA Lc ${apcaText} (advisory)` : ""}`}
          >
            {wcagPass ? (liveRatio >= 7.0 ? "AAA" : "AA") : "FAIL"}
          </span>
        )}
      </button>
    </PopoverNext>
  );
}
